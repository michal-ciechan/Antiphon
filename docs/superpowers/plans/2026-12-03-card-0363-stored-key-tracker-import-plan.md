# CARD-0363 — Stored-key authentication for tracker issue imports

Ship S1 with S2. Scheduled and explicit issue imports need the same stored credential resolution, and the explicit command needs to fail visibly when the import fails. Pagination is optional follow-up S3. Restart: server.

Source checked at master `65ad5a7c18504d7dbd41d5749ae0e2ea0eac5665`. The incident and active workflow were checked in investigation `b111a54700cf94b09a50719d8bfba737a0988e84`. [Investigation](../../investigations/2026-12-03-card-0363-tracker-sync-read-half-runs-unauthenticated-hits-github-anonymous-rate-limit.md)

## Ground truth

| Card assumption | Current code |
|---|---|
| The active board expects its stored GitHub key to authenticate issue imports. | Both entry points reach `ExternalTrackerSyncService.SyncAsync`, which parses the workflow without resolving `TokenKeyName`. `TrackerBidirectionalSyncService` resolves its own copy for later work. The GitHub adapter takes its bearer token from `ResolvedToken` or the configured environment variable. |
| Resolving once in the shared importer covers all import reads. | Candidate listing, blocker lookups and stale issue reconciliation all take the importer's config. `TrackerTokenResolver` selects project scope first, then global. A specified but missing or unreadable key yields null even when an environment fallback is configured. |
| Equivalent board configs can share cached reads. | `TrackerCache` shares requests inside a tick. Its key includes the environment variable name and config options. A stored key name can resolve to different credentials in two projects, even with identical YAML. |
| A failed read already fails the explicit command. | Candidate and stale-read failures can disappear into warnings, and a failed save can return the fetched count. Explicit unresolved keys are reported as skips. The API already serializes a per-board `error`, and `GithubSyncScriptTests.A_board_error_exits_1` pins its consumption by the CLI. |
| Authentication restores complete issue discovery. | `GitHubIssuesTracker.FetchByStatesAsync` fetches one page of 100 raw items per state before filtering pull requests. By-ID reconciliation only helps issues the board already knows. |

## Decisions

- **D-1. Resolve at issue import.** Use the existing resolver for the board's project, once per board per pass. Use the resulting config on every import read and carry it in-process to the later explicit phase. Resolving only in the explicit caller leaves the tick broken. A second independent resolution can pick a different credential partway through one explicit pass. Keep environment-backed and intentionally unauthenticated workflows compatible. Treat a null, empty or whitespace-only resolved value for a specified key as `TokenUnresolved` before any tracker call, even if `api_key_env` is present.
- **D-2. Use a board-local read cache for stored-key boards.** Preserve same-board deduplication and the existing tick-wide cache for environment-backed and intentionally anonymous boards. Decline reuse across stored-key boards, including boards in one project, since independently resolved credentials can differ and the cache stores tasks and their results. A cache key containing the key name alone is insufficient. Credentials and fingerprints stay out of cache keys and diagnostics.
- **D-3. Fold S2 into S1.** Return typed import failures and map them to fixed, credential-free strings in the existing `TrackerSyncBoardResult.Error` field. This makes the current CLI exit nonzero. Changing HTTP status, DTO shape or CLI logic would duplicate a working contract. Explicit sync ends work for the failed board before downstream re-fetch, comments, pushes or creates. Other boards continue. Scheduled import reports failures by board and keeps its existing attempt cadence, so a failing tracker does not drive a request on every poll or interrupt dispatch for unrelated cards.
- **D-4. Defer pagination.** It has a separate request-cost and completeness trade-off. The auth and failure-reporting fix can land without altering the admitted GitHub read budget or operation labels.

Follow the high-trust threat model. Signed-in read visibility is advisory. Review blockers are data loss, integrity, availability and credential exposure. New delegates use Codex. Placement preflight read `GET /api/runner-defaults` (revision 2) and `GET /api/session-runners`. Both Linux and Windows had eligible runners. Use the portable server lane for the checkpoints and omit `--runner` and `--platform`. [Standing operating rules](../../orchestration-loop.md#standing-operating-rules)

## Slices

### S1 + S2 — Authenticate and report import failures

- In `server/Application/Services/ExternalTrackerSyncService.cs`, route scheduled and scoped imports through one implementation. Use the already registered scoped `TrackerTokenResolver` from `server/Composition/AntiphonComposition.cs`. Keep existing count-only wrappers for callers that use them. A missing resolver in a credential-free hand-built fixture needs no key store. A stored-key import in any construction path requires successful resolution. Keep the authenticated config private to the import and explicit continuation. Keep existing workflow parse and unsupported-adapter skip behavior.
- Put the typed per-board outcome beside the importer. Distinguish unresolved credentials, key store failure, candidate fetch failure, secondary read failure and save failure. Keep the conservative blocker fallback and safe candidate updates on a secondary lookup failure, and report the import as partial. If the batch save fails, mark every board whose pending changes were discarded and exclude discarded work from the pulled count. Keep board events and settlement behind the successful save boundary. Propagate caller cancellation and map tracker timeouts with an active caller token to the corresponding read failure. Log board ID, fixed failure code and safe status metadata only. [Credential custody](../../agent-credentials.md#5-key-custody)
- In `server/Application/Services/TrackerBidirectionalSyncService.cs`, consume the selected board's import outcome and resolved config. Remove its separate resolution for this pass. Keep the per-board running guard, count semantics for successful imports and the existing routes. In `docs/workflow-tracker-block.md`, describe stored-key behavior for both triggers and the use of the existing board error. The scheduled warning carries the typed failure and the tick retains its attempt timestamp.
- Direct class is `tests/Antiphon.Tests/Application/TrackerBidirectionalSyncTests.cs`, using `tests/Antiphon.Tests/TestHelpers/FakeBidirectionalTracker.cs` for credential-sensitive reads and injected failures. The adapter already attaches the header from the config. Red/green and checkpoint CP-1 are below.

### S3 — Optional issue-list pagination

If commissioned separately, change `server/Infrastructure/IssueTrackers/GitHubIssuesTracker.cs` and `tests/Antiphon.Tests/Application/IssueTrackerAdapterTests.cs`. Follow GitHub's next-page signal for each state using locally constructed URLs for the same repository. Share the existing read budget across the listing, honor cancellation, exclude pull requests on every page and deduplicate by external ID. Count raw page entries or use the next-page signal to decide continuation, independent of PR filtering. A failed later page must surface as a fetch failure. The proposed exact red method is `GitHub_issue_listing_imports_following_pages`, using a stub handler and a pull-request-heavy first page followed by a unique issue. Its independent green row is below. Confirm costs and the existing read deadline before commissioning it.

**Existing tests affected.** No migration, public DTO shape, route mapping, operation label, remote script function or statement budget changes. Use the [impacted-classes table (CARD-1782)](../../testing-and-build.md#impacted-classes-card-1782) for rc impact. For contract inspection, `TrackerSyncEndpointTests` covers the existing routes and `GithubSyncScriptTests.A_board_error_exits_1` already pins the client behavior. Ordinary Code runs only the changed direct class. Review reads the diff and runs at most that class. Wider runs belong to rc qualification.

## Windmill re-enable gate

Keep `u/lndcobra/antiphon_github_sync` disabled. Before the operator re-enables it, land and activate S1+S2 and the GitHub label restoration, and confirm the running server SHA through `GET /api/version`. On the active version, observe one scheduled pull and perform one operator-authorized explicit run using the stored-key-only workflow. Confirm successful authenticated candidate GETs with credential-free status and quota evidence, expected imported issues, no per-board import errors, CLI exit 0, and the restored label set with no unintended label removals. Confirm deliberate unresolved-key and rejected-read failure behavior against test doubles before the live run. Never capture request headers or key values. Pagination is independent of this gate.

## Performance budget

This docs-only dispatch runs no builds or tests. S1+S2 Code uses one exact red witness (~13 min) and one green class (~14 min), about 27 min execution including the two isolated builds. S3 would be its own batch with ~13 min per red or green invocation. The server Integration batch is `Antiphon.Server` → `Antiphon.Tests` with the existing test-support fixture. Full downstream coverage stays with rc. Reference data from the November 24–30 Linux receipt census includes 105 builds of `Antiphon.Tests` across load bands, median 507 s and p90 784 s, median slot wait 45 s and p90 421 s, and a 12 s median test-host startup for small rows. The census source pin is `14f6931eb47b828e6b8f81d5f9af2283c12ef1bd`. It has no comparable class-level p95 or complete per-phase breakdown. Estimates are provisional under CARD-0363. [Timing census](../../investigations/2026-11-30-dev-loop-speed.md) · [Performance standards](../../testing-and-build.md#performance-standards)

Budget ~13 min for build, up to ~60 s for test startup, fixture preparation, bodies and teardown together, and ~5 s per new test body as planning estimates. Use the existing once-per-run `TestDbFixture` for Postgres readiness, migrations and data preparation, with its context/schema isolation. Keep container/readiness, migration and clone/setup timings separate when available. Use in-process credential and tracker doubles, zero new child process starts per test, no live HTTP, and normal cancellation at database and HTTP seams. S3 uses the same assembly hook and adds only in-process handler setup.

Set a provisional `--row-timeout 26m` for the direct red row and `--row-timeout 28m` for the green plan run, about twice their allowances. Existing per-case limits apply, with no new timeout attributes. Record queue admission separately using the finite build-slot deadline (45 min by default, exit 4 on expiry). Capture build, discovery, setup, DB, IO, test body and teardown timing, exact roster and TRX in ignored checkpoint evidence, joined by SHA, run, host/platform, load and category. Mark unavailable phases as unknown and keep unattributed time separate. Use the required red and green receipts and at most the next three comparable ordinary receipts to refine estimates toward ~2× measured p95. Record sample size and retain the provisional designation if evidence is sparse. Any execution expected or observed over 30 minutes triggers Debug with timing and selection. [Checkpoint runner](../../testing-and-build.md#checkpoint-runner-tool-card-0723)

## Verification design

Use one witness before the combined fix, then CP-1 on the committed fix. Commit and push the witness before building it, and verify the intended assertion fails on the witness-only commit. For red, use the build-slot-backed checkpoint `row` command with a fresh `bin-c0363-red/` output, `--min-executed 1` and the exact method filter below. For green, use the checkpoint tool `run --plan <this-plan> --rows CP-1 --row-timeout 28m` and own `wait` through settlement. Match class and witness names in fresh TRX. Positive controls (PC): none requested. Standing rules exclude source mutants from ordinary Code, Debug, Custom and Review.

| ID | Direct proof |
|---|---|
| V-1 | `TrackerBidirectionalSyncTests.Stored_key_authenticates_scheduled_and_explicit_imports` seeds same-config, same-key-name boards in two projects with distinct synthetic credentials. Make candidate and by-ID results depend on the expected credential, with a valid later explicit re-fetch unable to substitute for the first import. Assert per-board imports and correct candidate and by-ID calls after invoking the scheduled importer entry and the explicit service. On current source, the first import omits the credential. Assert credential comparisons as booleans, without logging headers or serializing configs. Red filter `/*/Antiphon.Tests.Application/TrackerBidirectionalSyncTests/Stored_key_authenticates_scheduled_and_explicit_imports`. |
| R-1 | In the same class, cover unresolved stored credentials with a configured env-key name, a healthy sibling board, and a credential-free workflow. Assert zero tracker calls for the unresolved board, a safe nonempty explicit error, and continued import for the other boards. |
| R-2 | In the same class, make the first candidate GET fail as a simulated 403 and leave the later calls capable of success. Assert the explicit board error and zero downstream calls for that board. Cover a secondary-read partial result and a failed save, including the retained or discarded count. The existing CLI contract converts the nonempty board error to exit 1. |
| R-3 | `TrackerBidirectionalSyncTests.Stored_key_import_rejects_http_before_the_first_request` runs both import triggers through the GitHub adapter and asserts zero handler requests, a typed scheduled warning and a fixed explicit error. The adapter requires HTTPS before sending a stored key. |
| R-4 | `TrackerBidirectionalSyncTests.Scheduled_import_assigns_one_owner_to_a_shared_new_issue_and_saves_other_boards` gives two stored-key boards the same new issue and a third board a distinct issue. Persisted links keep their owner. Among attempted new links in one pass, the first eligible board by ID owns the issue. The distinct issue commits in the same save. |
| R-5 | `TrackerBidirectionalSyncTests.Explicit_board_read_failure_discards_staged_cards_before_the_sibling_saves` injects a stale-reference query failure after staging the first board's card. The failed board reports an error with zero pulled, and the sibling commits only its own import. |

For the round-1 repairs, select the three R-3 through R-5 methods in one red row on the witness-only commit, then run CP-1 on the repair commit. Use the provisional 26-minute red and 28-minute green execution deadlines above. The repairs add no test infrastructure or native OS branches.

Round 3 retains the same application test build and database fixture. Use one red row for the three new witness methods and reuse the green build across the settings, endpoint and lane classification checks. The changed test files also select the repository invariant that checks fixture cleanup. The two guard selectors each target one class. The existing CLI exit-1 witness remains part of rc qualification.

| ID | Round 3 proof |
|---|---|
| R-6 | `TrackerBidirectionalSyncTests.Stored_key_import_checks_the_GitHub_destination` uses the real adapter with an in-process HTTP handler. An unapproved HTTPS host and a GitHub URL with user information get zero requests and a credential-free error. The public GitHub API and an approved Enterprise API receive the expected synthetic bearer. `TrackerSettingsValidationTests` checks the default and the accepted hostname format. |
| R-7 | `TrackerBidirectionalSyncTests.Scheduled_and_explicit_imports_claim_a_shared_issue_without_losing_the_unrelated_issue` pauses the scheduled context after staging two inserts and starts the explicit import on a second context. Both finish with one persisted shared owner and the unrelated scheduled link. |
| R-8 | `TrackerBidirectionalSyncTests.Explicit_import_saves_a_read_only_refresh_before_a_later_board_faults` verifies the earlier board's timestamp in a fresh context and checks the later board left no cards after the injected fault. `TrackerSyncEndpointTests` checks the existing endpoint and notification behavior. |

Round 4 moves each board's key lookup and all tracker reads before the claim transaction. Both entry points then use the same transaction-scoped advisory lock to check persisted issue owners and staged claims. Stale reconciliation applies only to links observed before its by-ID fetch. Run the exact R-9 and R-10 methods together on the witness commit, then run the same Final checkpoint group on the repair commit. Keep the 26-minute red and 28-minute green execution deadlines.

| ID | Round 4 proof |
|---|---|
| R-9 | `TrackerBidirectionalSyncTests.Scheduled_import_commits_while_an_explicit_tracker_read_is_paused` holds the GitHub adapter's HTTP response for one board and verifies the scheduled pass commits an unrelated board's issue before releasing that response. |
| R-10 | `TrackerBidirectionalSyncTests.Scheduled_import_preserves_the_healthy_board_when_a_later_key_query_fails` injects a PostgreSQL statement failure into the later board's ApiKeys query. It verifies the typed key-store warning, the healthy board's persisted import and the notification count. |

Round 5 captures each stale link's reference ID, card ID, external ID and PostgreSQL `xmin` before the by-ID fetch. The importer compares that observation with the persisted row under the existing claim lock. A changed link stays eligible for a fresh read on the next pass. The system column requires no model change or migration. Reconciliation makes a fresh by-ID request after observing the links so an earlier cached blocker response cannot drive a closure.

| ID | Round 5 proof |
|---|---|
| R-11 | `TrackerBidirectionalSyncTests.Scheduled_stale_close_preserves_a_link_refreshed_by_an_earlier_started_explicit_import` gates the tracker responses across two contexts. The scheduled pass reads CLOSED and pauses on a sibling board while an earlier-started explicit pass reads OPEN and commits a timestamp-only refresh. The card stays active and assigned at the same queue position, and the unstarted task stays queued. A subsequent pass with a fresh CLOSED response closes the card, dequeues it and cancels the task. Run the exact method as the red row, then include it in CP-1 on the fix. |

### Checkpoints

Single namespace-qualified class selectors and the repair witness methods have no suffix collisions in the intended roster. CP-1's execution floor includes the 50 prior cases and R-11. Check newly added methods in the same TRX. CP-7 reuses the CP-1 build for the named settlement cases, with a provisional one-minute estimate under the existing repair budget.

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---:|---:|
| CP-1 | S1-S2 | `tests/Antiphon.Tests -> bin-c0363-import/` | portable-server-tracker-import | `/*/Antiphon.Tests.Application/TrackerBidirectionalSyncTests/*` | V-1, R-1, R-2, R-3, R-4, R-5, R-6, R-7, R-8, R-9, R-10, R-11 | direct class, 0 failed | 51 | 14 |
| CP-3 | S1-S2 | CP-1 | portable-server-tracker-settings | `/*/Antiphon.Tests.Application/TrackerSettingsValidationTests/*` | R-6 | direct settings class, 0 failed | 5 | 1 |
| CP-4 | S1-S2 | CP-1 | portable-server-tracker-endpoints | `/*/Antiphon.Tests.Application/TrackerSyncEndpointTests/*` | R-8 | endpoint and notification behavior, 0 failed | 8 | 1 |
| CP-5 | S1-S2 | CP-1 | tracker-test-lane-category | `/*/Antiphon.Tests.Invariants/TestLaneCategoryGuardTests/*` | test-lane-category | one lane classification per test class, 0 failed | 2 | 1 |
| CP-6 | S1-S2 | `tests/Antiphon.Tests.Invariants -> bin-c0363-fixture-guard/` | tracker-test-fixture-cleanup | `/*/Antiphon.Tests.Invariants/TestFixtureCleanupGuardTests/*` | test-fixture-cleanup | fixture cleanup guard, 0 failed | 1 | 2 |
| CP-7 | S1-S2 | CP-1 | portable-server-card-task-settlement | `/*/Antiphon.Tests.Application/CardTaskSettlementTests/*` | R-11 | tracker close and unstarted task cancellation, 0 failed | 8 | 1 |

### Optional S3 checkpoint

Draft for the separate S3 commission. Its positive control count is zero. Use the exact red method in `IssueTrackerAdapterTests` named in S3, then the direct class. The floor includes seven existing methods and the new witness.

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---:|---:|
| CP-2 | S3 | `tests/Antiphon.Tests -> bin-c0363-pages/` | portable-server-tracker-pagination | `/*/Antiphon.Tests.Application/IssueTrackerAdapterTests/*` | V-2 | direct class, 0 failed | 8 | 13 |
